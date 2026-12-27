using ToolStripMenuItem = System.Windows.Forms.ToolStripMenuItem;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseDockMenu(App app, CancellationToken token)
    {
        var before = app.Windows.OfType<BrowserWindow>().ToHashSet();
        var prefs = app.Prefs;
        var saved = (prefs.NewTabsPrivate, prefs.PrivateTabsInSeparateWindow, prefs.ProfilesInOneWindow);
        using var menu = app.CreateTrayMenu();
        void Invoke(string title)
        {
            var item = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == title);
            Check(item.Enabled && item.Available, $"The tray offers {title}.");
            item.PerformClick();
        }
        IEnumerable<BrowserWindow> Created() => app.Windows.OfType<BrowserWindow>().Except(before);
        try
        {
            prefs.NewTabsPrivate = prefs.ProfilesInOneWindow = false;
            prefs.PrivateTabsInSeparateWindow = true;
            Invoke("New window");
            var regular = Created().Single();
            await Idle(regular, token);
            Check(regular.IsVisible && !regular.PrivateWindow && regular.Active?.Private != true,
                "The tray opens a regular browser window.");
            var selection = regular.Active;
            Invoke("New private tab");
            var secret = Created().Single(window => window.PrivateWindow);
            await Idle(secret, token);
            Check(secret.IsVisible && secret.Active?.Private == true && regular.Active == selection &&
                secret.CurrentProfile == regular.CurrentProfile,
                "The tray respects private window isolation and preserves the regular selection.");
            secret.CloseRequested();
            prefs.PrivateTabsInSeparateWindow = false;
            Invoke("New private tab");
            await Idle(regular, token);
            Check(Created().Single() == regular && regular.Active?.Private == true,
                "The same tray command opens an inline private tab when separate windows are off.");
        }
        finally
        {
            foreach (var window in Created().Reverse().ToArray()) window.CloseRequested();
            (prefs.NewTabsPrivate, prefs.PrivateTabsInSeparateWindow, prefs.ProfilesInOneWindow) = saved;
        }
    }
}
