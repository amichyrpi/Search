using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    // Keep progress changes local to the notice. Rebuilding the tab strip here would
    // interrupt a rename, address entry or a pointer drag when the hourly check runs.
    private void AddUpdateNotice(DockPanel parent, bool strip)
    {
        if (PrivateWindow || Active?.Private == true || Transient || !app.Updates.SupportsAutomaticInstall) return;
        var updates = app.Updates;
        var tile = !strip && (icons || OpeningIcons);
        var host = new Border();
        DockPanel.SetDock(host, strip ? Dock.Right : Dock.Bottom);
        parent.Children.Add(host);
        void Refresh()
        {
            host.Child = updates.ShouldShowNotice ? UpdateNotice(updates, strip, tile) : null;
            host.Visibility = host.Child == null ? Visibility.Collapsed : Visibility.Visible;
        }
        host.Loaded += (_, _) => { updates.Changed += Refresh; Refresh(); };
        host.Unloaded += (_, _) => updates.Changed -= Refresh;
        Refresh();
    }

    private FrameworkElement UpdateNotice(WindowsUpdater updates, bool strip, bool tile)
    {
        var state = updates.State;
        var ready = state.Stage == UpdateStage.Ready;
        string title = ready ? "Update ready" : "Update available";
        string action = ready ? updates.ReadyAction : updates.UsesGitHub ? "Download" : "Install";
        // An open context menu can outlive its offer. Never act on a different build.
        void Act()
        {
            if (ReferenceEquals(state, updates.State)) app.ActOnUpdate();
        }
        void Hide()
        {
            if (ReferenceEquals(state, updates.State)) app.DismissUpdateNotice();
        }

        var frame = new Border
        {
            CornerRadius = new CornerRadius(strip ? 12 : 9), BorderThickness = new Thickness(1),
            Background = Brushes.Transparent, ToolTip = state.Message,
            Margin = strip ? new Thickness(5, 0, 0, 0) : new Thickness(0, 0, 0, 6),
            VerticalAlignment = VerticalAlignment.Center, ContextMenu = Design.Menu([(action, Act), ("Hide", Hide)])
        };
        AutomationProperties.SetAutomationId(frame, strip ? "UpdatePill" : tile ? "UpdateTile" : "UpdateCard");
        AutomationProperties.SetName(frame, title);
        Design.Use(frame, Border.BorderBrushProperty, "Hairline");
        if (tile || strip)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(Symbols.Draw("arrow.down.circle", "Muted", tile ? 14 : 10));
            if (strip)
            {
                var text = Design.Text(title, "Ink", 11);
                text.Margin = new Thickness(4, 0, 0, 0);
                content.Children.Add(text);
            }
            var button = Design.Button(content, title + " — " + action, Act, strip ? "Ground" : null);
            button.Focusable = false;
            button.MinHeight = 0;
            button.Tag = frame.CornerRadius;
            button.Padding = strip ? new Thickness(8, 3, 8, 3) : new Thickness(0);
            frame.HorizontalAlignment = HorizontalAlignment.Center;
            frame.Height = strip ? 24 : Metrics.iconTile;
            if (tile) frame.Width = Metrics.iconTile;
            frame.Child = button;
            return frame;
        }

        var row = new DockPanel { Margin = new Thickness(8, 0, 5, 0) };
        frame.Height = SidebarRowHeight;
        frame.Child = row;
        var apply = Design.Button(Design.Text(action, "Ink", 11), action, Act, "Wash");
        apply.Focusable = false;
        apply.MinHeight = apply.Height = 21;
        apply.Tag = new CornerRadius(10.5);
        DockPanel.SetDock(apply, Dock.Right);
        row.Children.Add(apply);
        var dismiss = Design.Button(Symbols.Draw("xmark", "Muted", 9), "Hide update", Hide);
        dismiss.Focusable = false;
        dismiss.MinHeight = 0;
        dismiss.Width = 22;
        dismiss.Padding = new Thickness(0);
        dismiss.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(dismiss, Dock.Right);
        row.Children.Add(dismiss);
        var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = Symbols.Draw("arrow.down.circle", "Muted", 12);
        var words = Design.Text(title, "Ink", 12);
        label.Children.Add(icon);
        label.Children.Add(words);
        row.Children.Add(label);
        label.SizeChanged += (_, e) =>
        {
            var width = e.NewSize.Width;
            var full = new FormattedText(title, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new Typeface(words.FontFamily, words.FontStyle, words.FontWeight, words.FontStretch),
                words.FontSize, words.Foreground, VisualTreeHelper.GetDpi(words).PixelsPerDip).Width;
            words.Text = width >= full ? title : "Update";
            words.Visibility = width < 46 ? Visibility.Collapsed : Visibility.Visible;
            var both = width >= full + 21;
            icon.Visibility = both || width < 46 ? Visibility.Visible : Visibility.Collapsed;
            words.Margin = new Thickness(both ? 8 : 0, 0, 0, 0);
        };
        frame.MouseEnter += (_, _) =>
        {
            dismiss.Visibility = Visibility.Visible;
            Design.Use(frame, Border.BackgroundProperty, "Wash");
        };
        frame.MouseLeave += (_, _) =>
        {
            dismiss.Visibility = Visibility.Collapsed;
            frame.Background = Brushes.Transparent;
        };
        return frame;
    }
}
