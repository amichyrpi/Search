using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseZenImport(App app, CancellationToken token)
    {
        var root = Path.Combine(app.DataPath, "zen");
        var first = Directory.CreateDirectory(Path.Combine(root, "Profiles", "current"));
        var second = Directory.CreateDirectory(Path.Combine(root, "Profiles", "recovery", "sessionstore-backups"));
        File.WriteAllText(Path.Combine(root, "profiles.ini"), """
            [Profile0]
            Name=Daily Zen
            Path=Profiles/current
            [Profile1]
            Name=Recovery Zen
            Path=Profiles/recovery
            [Install1]
            Default=Profiles/current
            """);
        File.WriteAllText(Path.Combine(first.FullName, "zen-sessions.jsonlz4"), """
            {"spaces":[{"uuid":"s","name":"Zen Study"}],"groups":[{"id":"g","name":"Research","collapsed":true}],"tabs":[
              {"zenWorkspace":"s","pinned":true,"entries":[{"url":"https://zen-pin.example/"}]},
              {"zenWorkspace":"s","groupId":"g","entries":[{"url":"https://zen-open.example/"}]}]}
            """);
        File.WriteAllText(Path.Combine(second.FullName, "recovery.jsonlz4"), """
            {"windows":[{"spaces":[{"uuid":"r","name":"Zen Recovery"}],"tabs":[
              {"zenWorkspace":"r","entries":[{"url":"https://zen-recovered.example/"}]}]}]}
            """);
        var prefs = app.Prefs;
        var before = (prefs.UsesSpaces, prefs.ListPins);
        var here = new Workspace { Name = "Zen Import Test" };
        var window = app.OpenWindow(new WindowSession { Width = 1200, Height = 680, SpaceId = here.Id, Spaces = [here] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.UsesSpaces = prefs.ListPins = true;
            window.ShowSettingsCategory("Spaces & Pins");
            await Idle(window, token);
            var entry = Control<Button>(window, "Import Zen session");
            _ = window.Dispatcher.InvokeAsync(() => Click(entry));
            await Until(() => Summary() == "1 space, 1 pinned, 1 open tab", "Spaces & Pins previews the installed Zen session.");
            var dialog = Dialog()!;
            var profile = Control<ComboBox>(dialog, "Zen profile");
            Check(profile.SelectedItem is ComboBoxItem { Content: "Most recent: Daily Zen" }, "Zen's install default leads the profile picker.");
            Check(Control<Button>(dialog, "Choose Zen session file").IsEnabled, "Zen keeps a manual file picker.");
            var spaces = Control<CheckBox>(dialog, "Spaces and pinned tabs");
            var openTabs = Control<CheckBox>(dialog, "Open tabs and groups");
            Check(spaces.IsChecked == true && openTabs.IsChecked != true, "Zen defaults to spaces and pins and can include open tabs.");

            Select("Recovery Zen");
            await Until(() => Summary() == "1 space, 0 pinned, 1 open tab", "Zen can preview a recovery-only profile.");
            Select("All profiles");
            await Until(() => Summary() == "2 spaces, 1 pinned, 2 open tabs", "Zen counts the current and recovery profiles together.");
            Select("Most recent: Daily Zen");
            await Until(() => Summary() == "1 space, 1 pinned, 1 open tab", "Zen returns to the selected current profile.");
            var importingLibrary = window.Library;
            openTabs.IsChecked = true;
            Click(Control<Button>(dialog, "Bring them in"));
            await Idle(window, token);

            Check(importingLibrary.LastImport("Zen") is { Spaces: 1, Pins: 1, Tabs: 1 },
                "Zen records the chosen profile's imported space, pin and open tab.");
            var imported = window.SpaceRows.Single(space => space.Name == "Zen Study");
            var open = imported.Tabs.Single(tab => tab.Url == "https://zen-open.example/");
            Check(window.SpaceRows.All(space => space.Name != "Zen Recovery") && imported.Tabs.Any(tab =>
                    tab.Url == "https://zen-pin.example/" && tab.PinnedAsRow) && open.Waiting &&
                imported.Groups.Single(group => group.Id == open.GroupId) is { Name: "Research", Collapsed: true },
                "Zen confirmation imports the chosen profile's space, pin and sleeping grouped tab.");
        }
        finally
        {
            Dialog()?.Close();
            window.CloseRequested();
            var wasEnabled = prefs.UsesSpaces;
            (prefs.UsesSpaces, prefs.ListPins) = before;
            app.ApplySpacesAvailability(wasEnabled);
            app.PreferencesChanged();
        }

        Window? Dialog() => Application.Current.Windows.OfType<Window>()
            .SingleOrDefault(dialog => dialog.Owner == window && dialog.Title == "Import Zen session");
        string? Summary() => Dialog() is { } dialog ? VisualChildren(dialog).OfType<TextBlock>()
            .Single(label => AutomationProperties.GetAutomationId(label) == "ZenImportSummary").Text : null;
        void Select(string name)
        {
            var profile = Control<ComboBox>(Dialog()!, "Zen profile");
            profile.SelectedItem = profile.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Content, name));
        }

        static T Control<T>(DependencyObject owner, string name) where T : FrameworkElement => VisualChildren(owner).OfType<T>()
            .Single(control => AutomationProperties.GetName(control) == name);
        static void Click(Button button)
        {
            Check(button.IsEnabled && button.IsVisible, $"{AutomationProperties.GetName(button)} is available.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        async Task Until(Func<bool> ready, string assertion)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(25, token);
            Check(ready(), assertion);
        }
    }
}
