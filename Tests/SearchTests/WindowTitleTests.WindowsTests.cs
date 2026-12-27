using System.ComponentModel;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseWindowTitle(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only local window title fixtures.");
        Check(BrowserWindow.WindowName(" Example Domain\n", false) == "Example Domain" &&
            BrowserWindow.WindowName("", false) == "Search" && BrowserWindow.WindowName("   ", false) == "Search" &&
            BrowserWindow.WindowName("Something personal", true) == "Private Tab", "Window names trim page titles and hide private ones.");
        var separate = app.Prefs.PrivateTabsInSeparateWindow;
        app.Prefs.PrivateTabsInSeparateWindow = false;
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680 });
        var property = DependencyPropertyDescriptor.FromProperty(Window.TitleProperty, typeof(Window));
        var changes = new List<string>();
        void Record(object? sender, EventArgs args) => changes.Add(window.Title);
        try
        {
            var tab = window.OpenTab(origin + "/window-title");
            var page = window.GetPage(tab);
            await WaitFor(page, "/window-title", token);
            await Settle();
            var before = window.Title;
            property.AddValueChanged(window, Record);
            tab.Title = "";
            window.PageChanged(page);
            tab.Title = "Example Domain";
            window.PageChanged(page);
            Check(window.Title == before && changes.Count == 0, "A navigation does not flash an empty title.");
            await Settle();
            Check(changes.SequenceEqual(new[] { "Example Domain" }), "Windows receives just the last title in a burst.");

            tab.Name = "User label";
            window.PageChanged(page);
            var hidden = window.OpenTab(Address.Blank, isPrivate: true);
            Check(window.Title == "Private Tab", "Selecting a private tab changes the OS title immediately.");
            hidden.Name = "Private name";
            hidden.Title = "Private page";
            window.PageChanged(window.GetPage(hidden));
            await Settle();
            Check(changes.SequenceEqual(new[] { "Example Domain", "Private Tab" }),
                "Neither the pending rename nor private titles reach the taskbar.");
            window.Select(tab);
            Check(window.Title == "User label", "Selecting the original tab restores its custom name immediately.");
        }
        finally
        {
            property.RemoveValueChanged(window, Record);
            app.Prefs.PrivateTabsInSeparateWindow = separate;
            window.CloseRequested();
        }

        async Task Settle()
        {
            await Task.Delay(BrowserWindow.WindowTitleSettle + TimeSpan.FromMilliseconds(250), token);
            await Idle(window, token);
        }
    }
}
