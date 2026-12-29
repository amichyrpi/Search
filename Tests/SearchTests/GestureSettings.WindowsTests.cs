using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseGestureSettings(App app, CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.SwipeTaps, prefs.HoldsSwipeHistory, prefs.FloatFlicks, prefs.SwitcherKeys, prefs.SettingsPage);
        var window = OpenFixture();
        try
        {
            prefs.HoldsSwipeHistory = prefs.FloatFlicks = prefs.SwitcherKeys = prefs.SwipeTaps = true;
            window.ShowSettingsCategory("Keyboard & Mouse");
            await Idle(window, token);
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
            Check(!HasSwitch("Hold a swipe to pick from history"), "A fresh Settings view omits the retired swipe history switch.");

            await Find("mouse.habits");
            var habits = WithId<StackPanel>(view, "mouse.habits");
            Check(VisualChildren(habits).OfType<CheckBox>().Select(AutomationProperties.GetAutomationId).SequenceEqual(
                ["keys.backspaceBack", "keys.tabLinks", "keys.escapeStops", "media.keepKeys", Swipe.TapsKey,
                 "autoscroll", "wheel.smooth", "pages.bounce", "wheel.zoom", "menu.bookmark", "menu.goToSelection", "menu.otherBrowsers"]) &&
                WithId<StackPanel>(habits, "bookmarks.fromMenu").IsVisible,
                "Mouse and key habits shows the release controls and its right-click menu options in order.");
            await Find("Firefox");
            Check(WithId<CheckBox>(view, "menu.otherBrowsers").IsVisible, "A browser name finds its context menu switch.");
            VisualChildren(view).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Open Keyboard & Mouse at Mouse and key habits")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(WithId<CheckBox>(WithId<StackPanel>(view, "mouse.habits"), "menu.otherBrowsers").IsVisible,
                "Opening the context menu search result takes you to the containing mouse habits group.");

            await Find("force touch");
            var taps = WithId<CheckBox>(view, Swipe.TapsKey);
            Check(AutomationProperties.GetHelpText(taps).Contains("lighter", StringComparison.Ordinal),
                "Finding Force Touch describes both strengths of feedback.");
            Set(taps, false);
            Check(!prefs.SwipeTaps && prefs.HoldsSwipeHistory && prefs.FloatFlicks,
                "Switching off touchpad taps leaves held history and video flick enabled.");

            await Find("switcher.keys");
            Check(WithId<Border>(view, "note.switcher").IsVisible && !HasSwitch("Keys in the tab switcher"),
                "Switcher shortcuts appear as help on new installations.");
            await Find("spaces.gradient");
            Check(WithId<Border>(view, "note.spaceGradient").IsVisible, "Space colour help is searchable by its release key.");
            await Find("swipe.history");
            Check(WithId<Border>(WithId<StackPanel>(view, "AlwaysOnNotes"), Swipe.HistoryKey).IsVisible &&
                !HasSwitch("Hold a swipe to pick from history"), "The history search result is gesture help for new installs.");

            window.ShowSettingsCategory("Browsing");
            await Idle(window, token);
            Check(!HasSwitch("Flick the floating video to a corner"), "Browsing omits the floating video gesture switch.");
            prefs.FloatFlicks = false;
            await Find("float.flicks");
            Check(WithId<Border>(WithId<StackPanel>(view, "AlwaysOnNotes"), "note.flick").IsVisible && !prefs.FloatFlicks,
                "The video gesture is discoverable by its preference key and keeps an earlier off choice.");

            prefs.HoldsSwipeHistory = prefs.SwitcherKeys = false;
            var host = OpenFixture();
            try
            {
                host.ShowSettingsCategory("General");
                await Idle(host, token);
                var earlier = VisualChildren(host).OfType<WpfSettings>().Single();
                var legacyFind = VisualChildren(earlier).OfType<TextBox>()
                    .Single(box => AutomationProperties.GetName(box) == "Find a setting");
                legacyFind.Text = "switcher.keys";
                await WaitForSettingsSearch(host, earlier, legacyFind.Text, token);
                var keys = WithId<CheckBox>(earlier, "earlier.switcher.keys");
                Check(keys.IsChecked == false, "Earlier installs keep disabled switcher shortcuts.");
                Set(keys, true);
                Check(prefs.SwitcherKeys, "Earlier installs can enable the shortcuts.");
                legacyFind.Text = "swipe.history";
                await WaitForSettingsSearch(host, earlier, legacyFind.Text, token);
                var old = WithId<CheckBox>(earlier, "earlier." + Swipe.HistoryKey);
                Check(old.IsChecked == false, "An earlier off choice can still be found in General settings.");
                Set(old, true);
                Check(prefs.HoldsSwipeHistory, "The earlier choice restores held swipe history.");
            }
            finally { host.CloseRequested(); }

            bool HasSwitch(string name) => VisualChildren(view).OfType<CheckBox>().Any(box => AutomationProperties.GetName(box) == name);
            async Task Find(string query)
            {
                search.Text = query;
                await WaitForSettingsSearch(window, view, query, token);
            }
        }
        finally
        {
            window.CloseRequested();
            (prefs.SwipeTaps, prefs.HoldsSwipeHistory, prefs.FloatFlicks, prefs.SwitcherKeys, prefs.SettingsPage) = before;
        }

        BrowserWindow OpenFixture()
        {
            var fixture = app.OpenWindow(new WindowSession { Width = 1280, Height = 680 }, show: false);
            fixture.ShowActivated = fixture.ShowInTaskbar = false;
            fixture.WindowStartupLocation = WindowStartupLocation.Manual;
            fixture.Left = fixture.Top = -30000;
            fixture.Show();
            return fixture;
        }

        static T WithId<T>(DependencyObject root, string id) where T : FrameworkElement =>
            VisualChildren(root).OfType<T>().Single(item => AutomationProperties.GetAutomationId(item) == id);
        static void Set(CheckBox option, bool value)
        {
            option.IsChecked = value;
            option.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }
}
