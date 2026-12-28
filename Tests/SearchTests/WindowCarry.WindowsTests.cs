using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseWindowCarry(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Window carry uses a disposable app and loopback pages.");
        var prefs = app.Prefs;
        prefs.ProfilesInOneWindow = false;
        prefs.UsesSpaces = prefs.RestoreSession = true;
        prefs.StartsFresh = false;
        var tool = new Window { ShowInTaskbar = false, ShowActivated = false, Width = 180, Height = 50 };
        _ = new WindowInteropHelper(tool).EnsureHandle();

        var first = Session("/carry-first");
        var second = Session("/carry-second");
        var privateSession = Session("/carry-private");
        privateSession.PrivateWindow = true;
        var directory = Directory.CreateDirectory(Path.Combine(app.DataPath, "window-carry"));
        new Store(directory.FullName).Write("session", new[] { first, second, first.Snapshot() });
        var stored = new Store(directory.FullName).Read<List<WindowSession>>("session", () => []);
        var candidates = WindowSession.AtLaunch([.. stored, privateSession], prefs);
        var restoredWindows = new List<BrowserWindow>();
        try
        {
            restoredWindows.Add(app.OpenPrivateWindow(privateSession.Spaces[0].Profile,
                origin + "/carry-private", focus: false, show: false));
            Check(app.NextRegularWindow() == null && app.SavedWindows().Count == 0,
                "Native tool windows and private windows do not count as regular saved browser windows.");
            var front = app.RestoreOneWindowSessions(candidates, show: false) ??
                throw new InvalidOperationException("The saved launch did not restore a browser window.");
            restoredWindows.Add(front);
            var background = app.NextRegularWindow(second.Spaces[0].Profile) ??
                throw new InvalidOperationException("The second saved browser window was lost.");
            restoredWindows.Add(background);
            Check(front != background && !front.IsVisible && !background.IsVisible &&
                app.NextRegularWindow() == front && app.NextRegularWindow(privateSession.Spaces[0].Profile) == null,
                "Quiet startup keeps both restored windows hidden and leaves private sessions out.");
            Check(app.SavedWindows().Select(window => window.WindowId).SequenceEqual([first.WindowId, second.WindowId]),
                "Saving immediately after startup carries each restored window once, in its saved order.");

            front.ShowActivated = false;
            front.Show();
            await WaitFor(front.GetPage(front.Active!), "/carry-first", token);
            front.Hide();
            var saved = app.SavedWindows();
            Check(!front.IsVisible && !background.IsVisible &&
                saved.Select(window => window.WindowId).SequenceEqual([first.WindowId, second.WindowId]) &&
                saved.Select(window => window.Spaces[0].Active?.Url).SequenceEqual([origin + "/carry-first", origin + "/carry-second"]),
                "After a restored window has been shown and hidden, saving preserves its identity and both live tab addresses.");
        }
        finally
        {
            foreach (var window in restoredWindows) window.CloseRequested();
            tool.Close();
        }

        WindowSession Session(string path)
        {
            var tab = new Tab { Url = origin + path };
            var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
            return new WindowSession { Spaces = [space], SpaceId = space.Id };
        }
    }
}
