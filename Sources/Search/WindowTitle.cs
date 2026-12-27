using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private Tab? titledTab;
    private DispatcherTimer? pendingWindowTitle;
    internal static readonly TimeSpan WindowTitleSettle = TimeSpan.FromMilliseconds(250);

    internal static string WindowName(string? page, bool isPrivate) =>
        isPrivate ? "Private Tab" : string.IsNullOrWhiteSpace(page) ? "Search" : page.Trim();

    private void RefreshWindowName()
    {
        if (closed) return;
        var tab = Active;
        // Never delay a change of tab or leave a private page's name in Alt+Tab.
        if (tab != titledTab || tab == null || tab.Private || PrivateWindow)
        {
            pendingWindowTitle?.Stop();
            titledTab = tab;
            ApplyWindowName();
            return;
        }
        if (pendingWindowTitle?.IsEnabled == true || Title == WindowName(tab.Name ?? tab.Title, false)) return;
        if (pendingWindowTitle == null)
        {
            pendingWindowTitle = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = WindowTitleSettle };
            pendingWindowTitle.Tick += (_, _) =>
            {
                pendingWindowTitle.Stop();
                if (!closed) ApplyWindowName();
            };
        }
        pendingWindowTitle.Start();
    }

    private void ApplyWindowName()
    {
        var tab = Active;
        var name = WindowName(tab?.Name ?? tab?.Title, PrivateWindow || tab?.Private == true);
        if (Title != name) Title = name;
    }
}
