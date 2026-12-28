using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed class DownloadsPanel : DockPanel
{
    private readonly App app;
    private readonly BrowserWindow owner;
    private readonly bool floating;
    private readonly bool compact;
    private readonly TextBlock? footerNote;
    private readonly Button clear;
    private readonly TextBox? filter;
    private readonly StackPanel rows = new();
    private readonly ScrollViewer scroll;
    private readonly StackPanel footer;
    private readonly List<(Transfer Transfer, TextBlock Detail, TextBlock Speed, Border Bar, Border Fill, DockPanel Row)> meters = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    internal string Profile { get; }
    internal event Action? ListChanged;

    internal DownloadsPanel(App app, BrowserWindow owner, string profile, Action close, bool floating = false, bool fullPage = false)
    {
        this.app = app;
        this.owner = owner;
        this.floating = floating;
        compact = !fullPage;
        Profile = profile;
        UseLayoutRounding = true;
        Design.Use(this, BackgroundProperty, "Ground");

        if (fullPage) Design.LibraryHeader(this, "Downloads");
        else
        {
            var header = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
            var closeButton = HeaderButton("xmark", "Close downloads", close);
            DockPanel.SetDock(closeButton, Dock.Right);
            header.Children.Add(closeButton);
            var folderButton = HeaderButton("folder", "Open downloads folder", () => Launch(app.Fetches.FolderFor(owner)));
            DockPanel.SetDock(folderButton, Dock.Right);
            header.Children.Add(folderButton);
            var title = Design.Text("Downloads", "Ink", 12.5);
            title.FontWeight = FontWeights.SemiBold;
            header.Children.Add(title);
            DockPanel.SetDock(header, Dock.Top);
            Children.Add(header);
            AddRule(this, Dock.Top);
        }

        if (!floating && !fullPage)
        {
            filter = Design.Entry("Search downloads");
            filter.Margin = new Thickness(12, 12, 12, 0);
            DockPanel.SetDock(filter, Dock.Top);
            Children.Add(filter);
            filter.TextChanged += (_, _) => Render();
        }

        footer = new StackPanel();
        AddRule(footer);
        clear = Design.ActionPill("Clear list", "Clear finished downloads", () =>
        {
            app.Library(Profile).Downloads.Clear();
            app.Dirty();
            app.Fetches.Refresh(Profile);
        });
        clear.Focusable = !floating;
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        var footerActions = new DockPanel { Margin = fullPage ? new Thickness(0, 14, 0, 26) : new Thickness(12, 8, 12, 8) };
        if (fullPage) footer.Margin = new Thickness(22, 18, 22, 0);
        DockPanel.SetDock(clear, Dock.Right);
        footerActions.Children.Add(clear);
        if (fullPage)
        {
            footerNote = Design.Text("", "Muted", 12);
            footerNote.VerticalAlignment = VerticalAlignment.Center;
            footerNote.TextWrapping = TextWrapping.Wrap;
            footerNote.Margin = new Thickness(0, 0, 8, 0);
            footerActions.Children.Add(footerNote);
        }
        footer.Children.Add(footerActions);
        DockPanel.SetDock(footer, Dock.Bottom);
        Children.Add(footer);

        scroll = new ScrollViewer
        {
            Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = fullPage ? new Thickness(22, 0, 22, 0) : new Thickness(12), Focusable = false, IsTabStop = false,
        };
        ChromeScrollbars.Use(scroll);
        scroll.ScrollChanged += (_, _) => FadeScrollEdges();
        Children.Add(scroll);
        Render();
        Loaded += (_, _) =>
        {
            app.Fetches.Changed += Changed;
            app.Fetches.RowButtonsChanged += Render;
            Render();
        };
        Unloaded += (_, _) =>
        {
            app.Fetches.Changed -= Changed;
            app.Fetches.RowButtonsChanged -= Render;
            timer.Stop();
        };
        timer.Tick += (_, _) => RefreshMeters();
    }

    private void Changed(string profile)
    {
        if (!profile.Equals(Profile, StringComparison.OrdinalIgnoreCase)) return;
        if (filter is { Text.Length: > 0 } search &&
            app.Fetches.Listed(Profile).Any(item => item.Spotlit && !Matches(item.Record, search.Text.Trim())))
            search.Clear();
        else Render();
    }

    private void Render()
    {
        meters.Clear();
        rows.Children.Clear();
        var query = filter?.Text.Trim() ?? "";
        var completed = app.Library(Profile).Downloads;
        clear.Visibility = completed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        footer.Visibility = footerNote is not null || completed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (footerNote is not null)
        {
            var folder = Path.TrimEndingDirectorySeparator(app.Fetches.FolderFor(owner));
            var name = Path.GetFileName(folder);
            footerNote.Text = completed.Count > 0 ? "Clearing the list leaves the files where they are" :
                $"Files land in {(name.Length == 0 ? folder : name)}";
        }
        AddGroup("Current downloads", app.Fetches.Listed(Profile).Where(item => Matches(item.Record, query)).Select(ActiveRow));
        AddGroup("Completed", completed.Where(item => Matches(item, query)).Select(FinishedRow));
        if (rows.Children.Count == 0)
        {
            var message = Design.Text(query.Length == 0 ? "Nothing downloaded yet." : "No matching downloads", "Muted", 12);
            message.Margin = new Thickness(14, 12, 14, 12);
            rows.Children.Add(GroupCard(message));
        }

        RefreshMeters();
        if (meters.Any(row => row.Transfer.IsRunning || row.Transfer.Spotlit) && IsLoaded) timer.Start();
        else timer.Stop();
        ListChanged?.Invoke();
    }

    private void AddGroup(string name, IEnumerable<FrameworkElement> items)
    {
        var contents = new StackPanel();
        foreach (var item in items)
        {
            if (contents.Children.Count > 0) AddRule(contents);
            contents.Children.Add(item);
        }
        if (contents.Children.Count == 0) return;
        var caption = Design.Text(name, "Muted", 11.5);
        caption.Margin = new Thickness(2, rows.Children.Count > 0 ? 10 : 0, 2, 6);
        rows.Children.Add(caption);
        rows.Children.Add(GroupCard(contents));
    }

    private static CardEdge GroupCard(FrameworkElement content)
    {
        var card = new CardEdge { Child = content, UseHairline = true };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        card.SetCard(11);
        return card;
    }

    private static void AddRule(Panel panel, Dock? dock = null)
    {
        var rule = new Border { Height = 1 };
        Design.Use(rule, Border.BackgroundProperty, "Hairline");
        if (dock is { } edge) DockPanel.SetDock(rule, edge);
        panel.Children.Add(rule);
    }

    private void FadeScrollEdges()
    {
        if (SystemParameters.HighContrast || scroll.ScrollableHeight <= 0 || scroll.ViewportHeight <= 0)
        {
            scroll.OpacityMask = null;
            return;
        }
        const double fade = 24;
        var edge = Math.Min(.5, fade / scroll.ViewportHeight);
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        Color End(double hidden) => Color.FromArgb((byte)(255 * (1 - Math.Clamp(hidden / fade, 0, 1))), 0, 0, 0);
        mask.GradientStops.Add(new GradientStop(End(scroll.VerticalOffset), 0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, edge));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 1 - edge));
        mask.GradientStops.Add(new GradientStop(End(scroll.ScrollableHeight - scroll.VerticalOffset), 1));
        mask.Freeze();
        scroll.OpacityMask = mask;
    }

    private FrameworkElement ActiveRow(Transfer transfer)
    {
        var state = transfer.State switch
        {
            TransferState.Paused => StatusIcon(Symbols.Draw("\uE769", "Muted", 6)),
            TransferState.Failed => StatusIcon(new TextBlock
            {
                Text = "!", FontSize = 9, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }),
            _ => Symbols.Draw("arrow.down.circle", "Muted", 14)
        };
        var row = NewRow(state, transfer.Record.Name, "Ink", out var beside, out var content);
        var tools = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var iconsBeside = app.Prefs.DownloadIcons && !transfer.IsRunning;
        if (transfer.CanPause)
            tools.Children.Add(ActionButton("Pause", null, () => app.Fetches.Pause(transfer)));
        else if (transfer.CanResume)
            (iconsBeside ? beside : tools).Children.Add(ActionButton("Resume", "play", () => app.Fetches.Resume(transfer)));
        else if (transfer.State is TransferState.Pausing or TransferState.Resuming)
        {
            var pending = transfer.State == TransferState.Pausing ? "Pausing…" : "Resuming…";
            var action = SmallButton(pending, pending, () => { });
            action.IsEnabled = false;
            tools.Children.Add(action);
        }

        var detail = Design.Text("", "Muted", 11.5);
        detail.Margin = new Thickness(0, 2, 0, 0);
        var rate = Design.Text("", "Muted", 11.5);
        rate.Margin = new Thickness(6, 2, 0, 0);
        var fill = new CapsuleBorder { HorizontalAlignment = HorizontalAlignment.Left, Opacity = .6 };
        Design.Use(fill, Border.BackgroundProperty, "Ink");
        var bar = new CapsuleBorder
        {
            Width = 68, Height = 3, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 7, 0), VerticalAlignment = VerticalAlignment.Center, Child = fill
        };
        Design.Use(bar, Border.BackgroundProperty, "Hairline");
        var status = new DockPanel();
        DockPanel.SetDock(rate, Dock.Right);
        DockPanel.SetDock(bar, Dock.Left);
        status.Children.Add(rate);
        status.Children.Add(bar);
        status.Children.Add(detail);
        content.Children.Add(status);
        if (transfer.Failure is { } reason)
        {
            var message = Design.Text(reason, "Muted", 11.5);
            message.TextWrapping = TextWrapping.Wrap;
            message.Margin = new Thickness(0, 4, 0, 0);
            content.Children.Add(message);
        }
        if (transfer.CanRetry)
        {
            var retry = ActionButton("Retry", null, () => _ = app.Fetches.Retry(owner, transfer));
            retry.ToolTip = "Start the download again from the beginning";
            tools.Children.Add(retry);
        }
        // Search keeps the active controls and Retry as words. Only a stopped
        // transfer puts its Resume and Remove symbols beside the filename.
        var dismiss = transfer.IsRunning
            ? ActionButton("Cancel", null, () => app.Fetches.Dismiss(transfer))
            : ActionButton("Remove", "xmark", () => app.Fetches.Dismiss(transfer), destructive: iconsBeside);
        (iconsBeside ? beside : tools).Children.Add(dismiss);
        if (tools.Children.Count > 0) content.Children.Add(tools);
        if (transfer.Spotlit)
        {
            Design.Use(row, BackgroundProperty, "Wash");
            row.Loaded += (_, _) => row.BringIntoView();
        }
        meters.Add((transfer, detail, rate, bar, fill, row));
        AddAddressMenu(row, transfer.Record.Url);
        return row;
    }

    private static Grid StatusIcon(FrameworkElement mark)
    {
        var icon = new Grid { Width = 14, Height = 14 };
        Design.Use(mark, System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
        icon.Children.Add(Symbols.Draw("circle", "Muted", 14));
        icon.Children.Add(mark);
        return icon;
    }

    private FrameworkElement FinishedRow(Download record)
    {
        var exists = File.Exists(record.Path);
        var playable = exists && record.Status == "Completed";
        var icon = Symbols.Draw(exists ? "doc" : "doc.badge.ellipsis", exists ? "Muted" : "Faint", 15);
        var row = NewRow(icon, record.Name, exists ? "Ink" : "Faint", out var tools, out var content, finished: true);
        if (playable)
            tools.Children.Add(ActionButton("Open", "arrow.up.forward.square", () => Launch(record.Path), compact: compact));
        if (exists)
            tools.Children.Add(ActionButton("Show in File Explorer", "folder", () => Reveal(owner, record.Path),
                text: "Show in Explorer", compact: compact));
        tools.Children.Add(ActionButton("Remove", "xmark", () =>
        {
            app.Library(Profile).Downloads.Remove(record);
            app.Dirty();
            app.Fetches.Refresh(Profile);
        }, destructive: true, compact: compact));

        var details = new List<string>();
        if (record.Status != "Completed") details.Add(record.Status);
        if (record.IsScreenshot) details.Add("Screenshot");
        else if (Uri.TryCreate(Loot.AddressOf(record.Url), UriKind.Absolute, out var source))
            details.Add(Address.Displayed(source, siteOnly: true));
        if (record.At != default) details.Add(DownloadAge(record.At, DateTimeOffset.UtcNow));
        var detail = Design.Text(string.Join(" · ", details), "Muted", 11.5);
        detail.ToolTip = record.At == default ? detail.Text : $"{detail.Text} ({record.At.LocalDateTime:g})";
        detail.Margin = new Thickness(0, 2, 0, 0);
        content.Children.Add(detail);
        row.Focusable = !floating;
        AutomationProperties.SetName(row, record.Name);
        if (!exists)
        {
            AutomationProperties.SetHelpText(row, "File missing");
            row.ToolTip = "File missing";
            detail.ToolTip = "File missing" + Environment.NewLine + detail.ToolTip;
            ((TextBlock)content.Children[0]).ToolTip = record.Name + Environment.NewLine + "File missing";
        }
        row.MouseEnter += (_, _) => ShowActions();
        row.MouseLeave += (_, _) => ShowActions();
        row.IsKeyboardFocusWithinChanged += (_, _) => ShowActions();
        ShowActions();
        void ShowActions()
        {
            var showing = row.IsMouseOver || row.IsKeyboardFocusWithin;
            if (showing) Design.Use(row, BackgroundProperty, "Hover");
            else row.Background = Brushes.Transparent;
            AddressMotion.RevealAction(tools, showing, app.Prefs,
                reserve => tools.Visibility = reserve ? Visibility.Visible : Visibility.Collapsed);
        }

        void Open() { if (!owner.OpenDownloadedMarkdown(record.Path)) Launch(record.Path); }
        AddAddressMenu(row, record.Url, playable ? Open : null);
        if (playable)
        {
            EnableOpenAndDrag(row, tools, record, Open);
            row.KeyDown += (_, args) =>
            {
                if (args.OriginalSource != row || args.Key != Key.Enter) return;
                args.Handled = true;
                Open();
            };
        }
        return row;
    }

    private static string DownloadAge(DateTimeOffset date, DateTimeOffset now)
    {
        var age = now - date;
        if (age.TotalMinutes < 1) return "Just now";
        if (age.TotalHours < 1) return $"{(int)age.TotalMinutes}m ago";
        if (age.TotalDays < 1) return $"{(int)age.TotalHours}h ago";
        if (age.TotalDays < 7) return $"{(int)age.TotalDays}d ago";
        if (age.TotalDays < 35) return $"{(int)age.TotalDays / 7}w ago";
        return date.LocalDateTime.ToString("d");
    }

    private static DockPanel NewRow(FrameworkElement icon, string name, string ink, out WrapPanel tools,
        out StackPanel content, bool finished = false)
    {
        var row = new DockPanel { Background = Brushes.Transparent };
        var mark = new Border
        {
            Child = icon, Width = 18, Margin = new Thickness(14, finished ? 0 : 11, 12, 0),
            VerticalAlignment = finished ? VerticalAlignment.Center : VerticalAlignment.Top
        };
        DockPanel.SetDock(mark, Dock.Left);
        row.Children.Add(mark);
        tools = new WrapPanel
        {
            VerticalAlignment = finished ? VerticalAlignment.Center : VerticalAlignment.Top,
            Margin = new Thickness(0, finished ? 0 : 10, 10, 0)
        };
        DockPanel.SetDock(tools, Dock.Right);
        row.Children.Add(tools);
        content = new StackPanel { Margin = new Thickness(0, 9, 12, 9), Background = Brushes.Transparent };
        content.Children.Add(FileName(name, ink));
        row.Children.Add(content);
        return row;
    }

    private static TextBlock FileName(string name, string ink)
    {
        var label = Design.Text(name, ink);
        label.ToolTip = name;
        AutomationProperties.SetName(label, name);
        var characters = StringInfo.ParseCombiningCharacters(name);
        if (characters.Length < 3) return label;
        label.SizeChanged += (_, args) =>
        {
            var width = args.NewSize.Width;
            if (width <= 0) return;
            var typeface = new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch);
            var dpi = VisualTreeHelper.GetDpi(label).PixelsPerDip;
            double Width(string text) => new FormattedText(text, CultureInfo.CurrentCulture, label.FlowDirection,
                typeface, label.FontSize, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;
            if (Width(name) <= width)
            {
                label.Text = name;
                return;
            }
            var low = 2;
            var high = characters.Length - 1;
            var fitted = "…";
            while (low <= high)
            {
                var count = (low + high) / 2;
                var candidate = name[..characters[(count + 1) / 2]] + "…" + name[characters[characters.Length - count / 2]..];
                if (Width(candidate) <= width)
                {
                    fitted = candidate;
                    low = count + 1;
                }
                else high = count - 1;
            }
            label.Text = fitted;
        };
        return label;
    }

    private Button SmallButton(object content, string label, Action click, bool icon = false)
    {
        var button = Design.Quick(content, label, click, icon);
        button.Margin = new Thickness(icon ? 2 : 4, 0, 0, 0);
        button.Focusable = !floating;
        return button;
    }

    private Button HeaderButton(string glyph, string name, Action action)
    {
        var button = Design.Button(Symbols.Draw(glyph), name, action);
        button.MinHeight = button.Width = button.Height = 26;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(8, 0, 0, 0);
        button.Focusable = !floating;
        return button;
    }

    private Button ActionButton(string name, string? glyph, Action action, bool destructive = false, string? text = null, bool compact = false)
    {
        var icons = glyph != null && (compact || app.Prefs.DownloadIcons);
        var label = icons ? Symbols.Draw(glyph!, "Ink", 12) : Design.Text(text ?? name, "Ink", 11.5);
        if (destructive && !SystemParameters.HighContrast)
            label.SetValue(System.Windows.Documents.TextElement.ForegroundProperty,
                Design.IsDark(app.Prefs.Look) ? Brushes.LightCoral : Brushes.Firebrick);
        return SmallButton(label, name, action, icon: icons);
    }

    private void AddAddressMenu(FrameworkElement row, string candidate, Action? open = null)
    {
        var address = Loot.AddressOf(candidate);
        var actions = new List<(string Name, Action? Run)>();
        if (open != null) actions.Add(("Open file", open));
        if (address.Length != 0) actions.Add(("Copy address", () => owner.CopyDownloadAddress(address)));
        if (actions.Count == 0) return;
        row.ContextMenu = Design.Menu(actions);
    }

    private void RefreshMeters()
    {
        var watch = false;
        foreach (var (transfer, detail, speed, bar, fill, row) in meters)
        {
            if (!transfer.Spotlit && row.Background != Brushes.Transparent) row.Background = Brushes.Transparent;
            watch |= transfer.IsRunning || transfer.Spotlit;
            var label = transfer.Label(app.Prefs.ShowDownloadSpeed);
            var separator = label.LastIndexOf(" · ", StringComparison.Ordinal);
            var showsRate = separator >= 0 && label.EndsWith("/s", StringComparison.Ordinal);
            detail.Text = showsRate ? label[..separator] : label;
            speed.Text = showsRate ? label[(separator + 3)..] : "";
            speed.Visibility = showsRate ? Visibility.Visible : Visibility.Collapsed;
            var fraction = transfer.Fraction;
            bar.Visibility = fraction.HasValue ? Visibility.Visible : Visibility.Collapsed;
            // Resize the fill itself so the round ends are never stretched.
            fill.Width = bar.Width * Math.Clamp(fraction ?? 0, 0, 1);
        }
        if (!watch) timer.Stop();
    }

    private void EnableOpenAndDrag(FrameworkElement row, FrameworkElement tools, Download record, Action open)
    {
        Point? pressed = null;
        bool OnAction(MouseButtonEventArgs args) => args.OriginalSource is DependencyObject source &&
            (source == tools || tools.IsAncestorOf(source));
        row.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (!OnAction(args) && row.CaptureMouse()) pressed = args.GetPosition(row);
        };
        row.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (pressed == null) return;
            pressed = null;
            row.ReleaseMouseCapture();
            if (!OnAction(args) && new Rect(row.RenderSize).Contains(args.GetPosition(row))) open();
        };
        row.LostMouseCapture += (_, _) => pressed = null;
        row.MouseMove += (_, args) =>
        {
            if (pressed is not { } start || args.LeftButton != MouseButtonState.Pressed) return;
            var point = args.GetPosition(row);
            if (Math.Abs(point.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            pressed = null;
            row.ReleaseMouseCapture();
            owner.DragDownload(row, record);
        };
    }

    private static bool Matches(Download item, string query) => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Url.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.IsScreenshot && "Screenshot".Contains(query, StringComparison.OrdinalIgnoreCase);

    private void Launch(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            owner.Status("This file is no longer in its original folder.");
            return;
        }
        try { App.OpenSystem(path); }
        catch (System.ComponentModel.Win32Exception error) { owner.Status(error.Message); }
    }

    internal static void Reveal(BrowserWindow owner, string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var start = new ProcessStartInfo("explorer.exe");
            start.ArgumentList.Add("/select," + path);
            Process.Start(start)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception error) { owner.Status(error.Message); }
    }
}
