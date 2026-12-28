using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // Use the ordinary accessibility controls, never a bridge from an isolated
    // local automation page to the user's profile catalog.
    private static async Task ExerciseScriptProfiles(App app, BrowserWindow personal, BrowserWindow work, CancellationToken token)
    {
        var id = work.CurrentProfile;
        var saved = app.Prefs.SettingsPage;
        try
        {
            app.Library(id).ProfileLabel = "Script Work";
            work.Hide();
            personal.ShowSettingsCategory("Spaces & Pins");
            await Idle(personal, token);
            var button = OpenButton(personal, id);
            Check(button?.GetName() == "Open Script Work", "Profiles expose a name and a stable automation identifier.");
            personal.CloseSettings();
            app.Library(id).ProfileLabel = "Script Renamed";
            app.SpacesChanged();
            personal.ShowSettingsCategory("Spaces & Pins");
            await Idle(personal, token);
            var renamed = OpenButton(personal, id);
            Check(renamed?.GetName() == "Open Script Renamed" && renamed.GetAutomationId() == button!.GetAutomationId(),
                "Renaming a profile keeps its identifier.");
            var before = app.NextRegularWindow();
            var count = app.SavedWindows().Count;
            Check(OpenButton(personal, "Profile-" + Guid.NewGuid().ToString("N")) == null &&
                app.NextRegularWindow() == before && !work.IsVisible,
                "An unknown identifier leaves the current profile alone.");
            InvokeProfile(renamed!);
            await Idle(work, token);
            Check(work.IsVisible && app.NextRegularWindow(id) == work && work.CurrentProfile == id && app.SavedWindows().Count == count,
                "Opening the renamed profile reuses its window.");
            personal.CloseSettings();
            personal.Hide();
            work.ShowSettingsCategory("Spaces & Pins");
            await Idle(work, token);
            var back = OpenButton(work, "Default");
            Check(back?.GetName() == "Open Personal", "Personal is available by its original identifier.");
            InvokeProfile(back!);
            await Idle(personal, token);
            Check(personal.IsVisible && app.NextRegularWindow("Default") == personal && app.SavedWindows().Count == count,
                "Moving back to Personal reuses the first window.");
        }
        finally
        {
            work.CloseSettings();
            personal.CloseSettings();
            app.Prefs.SettingsPage = saved;
        }

        static ButtonAutomationPeer? OpenButton(BrowserWindow window, string profile) =>
            VisualChildren(window).OfType<Button>().Where(button => button.IsVisible)
                .Select(button => new ButtonAutomationPeer(button))
                .SingleOrDefault(peer => peer.GetAutomationId() == "OpenProfile" + profile);

        static void InvokeProfile(ButtonAutomationPeer button) =>
            ((IInvokeProvider)button.GetPattern(PatternInterface.Invoke)!).Invoke();
    }
}
