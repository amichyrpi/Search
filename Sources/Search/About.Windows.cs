namespace Search.Windows;

internal sealed partial class App
{
    private Window? aboutWindow;

    private void ShowAbout()
    {
        if (aboutWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        // The tray is available even when every browser window is closed.
        var dialog = new Window
        {
            Title = "About Search", Icon = IconSource.Window(), Width = 320,
            ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, FontFamily = Design.SmallText
        };
        Design.Apply(dialog, Prefs.Look);
        Design.Use(dialog, Control.BackgroundProperty, "Ground");
        var panel = new StackPanel { Margin = new Thickness(28, 24, 28, 20) };
        void Add(FrameworkElement element, double top)
        {
            element.HorizontalAlignment = HorizontalAlignment.Center;
            element.Margin = new Thickness(0, top, 0, 0);
            panel.Children.Add(element);
        }

        Add(new Image { Source = dialog.Icon, Width = 72, Height = 72 }, 0);
        Add(WhatsNewPresentation.Heading("Search", 15), 10);
        var version = new TextBox
        {
            Text = $"Version {WindowsUpdater.RunningVersion}", FontSize = 12,
            IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Padding = new Thickness(0), TextAlignment = TextAlignment.Center
        };
        Design.Use(version, Control.ForegroundProperty, "Muted");
        Add(version, 3);
        var host = new Uri(BrowserWindow.SearchWebsite).Host;
        var link = Design.Text(host, "Muted", 12);
        link.TextDecorations = TextDecorations.Underline;
        Add(Design.Button(link, "Open " + host, () => ShowFront().OpenSearchWebsite()), 3);
        Add(Design.ActionPill("What's New", "What's New", () =>
        {
            dialog.Close();
            ShowFront().ShowWhatsNewNote();
        }), 12);
        Add(Design.Text("© Office Commun · Search", "Faint", 11), 16);
        dialog.Content = panel;
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            dialog.Close();
        };
        dialog.Closed += (_, _) => aboutWindow = null;
        aboutWindow = dialog;
        dialog.Show();
    }
}
