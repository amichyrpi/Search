using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSearchWebsite(App app, CancellationToken token)
    {
        Check(app.IsTest && new Uri(BrowserWindow.SearchWebsite) == new Uri("https://searchbrowser.app/"),
            "The Search Website command points directly to Search over HTTPS.");
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750 });
        try
        {
            var menu = window.BuildMainMenu(window);
            Check(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Search Website")).IsEnabled,
                "The browser menu offers Search Website.");
            window.ShowSettingsCategory("About");
            await Idle(window, token);
            Check(VisualChildren(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Open Search Website").IsEnabled,
                "About offers Search Website alongside the Windows project link.");
        }
        finally { window.CloseRequested(); }
    }
}
